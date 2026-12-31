using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.IPC;

/// <summary>
/// Client side of the sterm-daemon pipe protocol (see <see cref="DaemonMessageTypes"/>).
///
/// <list type="bullet">
/// <item>All outgoing messages go through one channel drained by a single writer task, so the pipe
/// is never written concurrently and input ordering is preserved.</item>
/// <item>Input writes and resizes are fire-and-forget; consecutive queued writes to the same pane are
/// coalesced into one message.</item>
/// <item>Requests carry an id; responses are matched by id. Late responses (after a timeout) are dropped.
/// Legacy (v1) daemons that do not echo ids are matched FIFO, which is exact because they answer every
/// line in order.</item>
/// <item>An intentional <see cref="Dispose"/> does not raise <see cref="Disconnected"/>.</item>
/// </list>
/// </summary>
public sealed class DaemonClient : IDisposable
{
    private const int MaxCoalescedWriteBytes = 64 * 1024;
    private const int MaxBatchBytes = 1024 * 1024;

    private enum ProtocolMode { Unknown, Legacy, Modern }

    private sealed class Outgoing
    {
        public required DaemonRequest Request;
        public byte[]? WriteData; // non-null => SESSION_WRITE payload (coalescable)
    }

    private sealed class Connection(Stream pipe)
    {
        public Stream Pipe = pipe; // NamedPipeClientStream in production; any stream in tests
        public readonly Channel<Outgoing> Outbox = Channel.CreateUnbounded<Outgoing>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        public readonly ConcurrentDictionary<long, TaskCompletionSource<DaemonResponse?>> Pending = new();
        /// <summary>Ids (0 = no waiter) of lines sent while the daemon may answer untagged, in send order.</summary>
        public readonly ConcurrentQueue<long> UntaggedFifo = new();
        public readonly CancellationTokenSource Cts = new();
        public volatile ProtocolMode Mode = ProtocolMode.Unknown;
        public volatile bool Intentional;
        public int Lost;
        public Task WriterTask = Task.CompletedTask;
    }

    private readonly object _connLock = new();
    private Connection? _conn;
    private volatile bool _connected; // handshake done
    private volatile bool _disposed;
    private long _nextId;
    private readonly ConcurrentDictionary<string, byte> _attachedPanes = new(StringComparer.Ordinal);

    private long _droppedResponses;
    private long _timedOutRequests;
    private long _malformedLines;
    private long _writeLinesSent;

    public DaemonClient() : this(DaemonProtocol.DefaultPipeName) { }

    public DaemonClient(string pipeName)
    {
        PipeName = pipeName;
    }

    public string PipeName { get; }

    /// <summary>Default timeout for request/response round trips.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Timeout for SESSION_SNAPSHOT (large payloads).</summary>
    public TimeSpan SnapshotTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Timeout for the HELLO handshake on connect.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Returns the build id of the daemon exe this app would launch (null = unknown, compare protocol
    /// version only). Overridable for tests.
    /// </summary>
    public Func<string?> ExpectedBuildIdProvider { get; set; } = DefaultExpectedBuildId;

    /// <summary>
    /// Replaces launching sterm-daemon.exe; returns true if a daemon was started. Used by tests,
    /// which must never start a real daemon.
    /// </summary>
    public Func<bool>? DaemonLauncher { get; set; }

    public bool IsConnected => _connected && _conn is { } c && Volatile.Read(ref c.Lost) == 0 && (c.Pipe is not PipeStream ps || ps.IsConnected);

    /// <summary>HELLO info of the connected daemon; null when disconnected or for a legacy daemon.</summary>
    public DaemonHelloInfo? DaemonInfo { get; private set; }

    /// <summary>True when the connected daemon does not speak protocol v2 (no ids, replies to writes).</summary>
    public bool IsLegacyDaemon => _conn?.Mode == ProtocolMode.Legacy;

    /// <summary>True when the connected daemon runs different code than the one shipped with this app.</summary>
    public bool IsDaemonOutdated { get; private set; }

    /// <summary>Human-readable status for the UI (e.g. status bar tooltip); null when all is well.</summary>
    public string? StatusMessage { get; private set; }

    public long DroppedResponseCount => Interlocked.Read(ref _droppedResponses);
    public long TimedOutRequestCount => Interlocked.Read(ref _timedOutRequests);
    public long MalformedLineCount => Interlocked.Read(ref _malformedLines);
    /// <summary>Number of SESSION_WRITE lines put on the wire (after coalescing).</summary>
    public long WriteLinesSent => Interlocked.Read(ref _writeLinesSent);

    /// <summary>Panes this client has attached (dedupe guard).</summary>
    public IReadOnlyCollection<string> AttachedPanes => _attachedPanes.Keys.ToList();

    public event Action<string, byte[]>? RawOutputReceived;  // paneId, VT bytes
    public event Action<string, int>? SessionExited;          // paneId, exitCode
    public event Action<string, string>? TitleChanged;        // paneId, title
    public event Action<string, string>? CwdChanged;          // paneId, directory
    public event Action<string>? BellReceived;                // paneId
    /// <summary>Another client attached to this pane; it no longer receives our input or sends us output.</summary>
    public event Action<string>? Detached;                    // paneId
    public event Action? Connected;
    /// <summary>Raised when the connection is lost unexpectedly. Never raised by <see cref="Dispose"/>.</summary>
    public event Action? Disconnected;
    public event Action? StatusChanged;

    /// <summary>Test/diagnostic override for <see cref="LogDaemon"/>.</summary>
    public static Action<string>? LogOverride { get; set; }

    // ───────────────────────────── Connect / handshake ─────────────────────────────

    /// <summary>
    /// Connects to the daemon pipe and performs the HELLO handshake. Blocking; call from a
    /// background thread. Returns true if connected.
    /// </summary>
    public bool TryConnect(int timeoutMs = 300)
    {
        if (_disposed) return false;
        if (IsConnected) return true;

        NamedPipeClientStream? pipe = null;
        try
        {
            // Asynchronous (overlapped) so the reader and writer can use the handle concurrently.
            pipe = new NamedPipeClientStream(".", PipeEndpoint.StreamName(PipeName), PipeDirection.InOut,
                PipeEndpoint.Options(PipeOptions.Asynchronous));
            LogDaemon($"[Connect] Connecting to {PipeName} ({timeoutMs}ms)...");
            pipe.Connect(timeoutMs);
        }
        catch (Exception ex)
        {
            LogDaemon($"[Connect] {ex.GetType().Name}: {ex.Message}");
            pipe?.Dispose();
            return false;
        }

        var c = new Connection(pipe);
        lock (_connLock)
        {
            if (_disposed) { pipe.Dispose(); return false; }
            _conn = c;
        }
        c.WriterTask = Task.Run(() => WriterLoopAsync(c));
        var thread = new Thread(() => ListenLoop(c)) { IsBackground = true, Name = "DaemonClient-Listen" };
        thread.Start();

        DaemonResponse? hello;
        try
        {
            hello = SendRequestCoreAsync(c, new DaemonRequest { Type = DaemonMessageTypes.Hello }, HandshakeTimeout)
                .GetAwaiter().GetResult();
        }
        catch { hello = null; }

        if (hello == null)
        {
            LogDaemon("[Connect] Handshake got no response; closing.");
            CloseConnection(c, intentional: true);
            return false;
        }

        DaemonHelloInfo? info = null;
        if (c.Mode == ProtocolMode.Modern && hello.Success && hello.Data != null)
        {
            try { info = JsonSerializer.Deserialize<DaemonHelloInfo>(hello.Data); } catch { }
        }

        DaemonInfo = info;
        string? expected = null;
        try { expected = ExpectedBuildIdProvider(); } catch { }
        SetOutdated(DaemonVersionPolicy.IsOutdated(info, expected));
        _connected = true;
        LogDaemon(info != null
            ? $"[Connect] Connected: protocol={info.ProtocolVersion} version={info.Version} build={info.BuildId} expected={expected ?? "?"} pid={info.ProcessId} sessions={info.LiveSessions} clients={info.Clients}"
            : "[Connect] Connected to LEGACY daemon (no HELLO support)");
        return true;
    }

    /// <summary>True if the daemon pipe exists (even with every instance busy), without waiting for a connect timeout.</summary>
    private bool PipeExists()
    {
        try { return NamedPipeClient.PipeNameExists(PipeName); }
        catch { return true; } // unknown: fall back to the normal connect attempt
    }

    /// <summary>Fires the Connected event. Call after TryConnect succeeds.</summary>
    public void RaiseConnected() => Connected?.Invoke();

    /// <summary>
    /// Full startup path: connect to a running daemon (or start one), then apply the version policy:
    /// an outdated idle daemon is shut down and replaced; an outdated busy one is kept and flagged.
    /// Blocking; call from a background thread.
    /// </summary>
    public bool ConnectOrStartDaemon(int quickTimeoutMs = 300)
    {
        // No daemon pipe at all (first start, after a reboot): Connect would poll for the whole
        // timeout before giving up, so start the daemon right away.
        if (!PipeExists())
        {
            LogDaemon($"[Connect] No pipe {PipeName}; starting the daemon without waiting");
            return StartDaemonAndConnect();
        }

        if (!TryConnect(quickTimeoutMs))
            return StartDaemonAndConnect();

        var decision = EvaluateVersionDecision();
        LogDaemon($"[Connect] Version decision: {decision}");
        if (decision == DaemonVersionDecision.UseOutdated)
            LogDaemon("[Connect] WARNING: keeping the outdated daemon because it has live sessions or other clients; restart Shepherd Term after closing them to update it.");
        if (decision != DaemonVersionDecision.Restart)
            return true;

        if (RestartDaemon())
            return true;

        // Restart failed: use whatever is reachable.
        return IsConnected || TryConnect(1000) || StartDaemonAndConnect();
    }

    /// <summary>Applies <see cref="DaemonVersionPolicy"/> to the current connection.</summary>
    public DaemonVersionDecision EvaluateVersionDecision()
    {
        if (!IsConnected) return DaemonVersionDecision.Compatible;
        string? expected = null;
        try { expected = ExpectedBuildIdProvider(); } catch { }

        var info = DaemonInfo;
        int live, others;
        if (info != null)
        {
            live = info.LiveSessions;
            others = Math.Max(0, info.Clients - 1);
        }
        else
        {
            var sessions = ListSessionsAsync().GetAwaiter().GetResult();
            live = sessions.Count(s => s.IsRunning);
            others = 0; // unknown for legacy daemons
        }
        return DaemonVersionPolicy.Decide(info, expected, live, others);
    }

    /// <summary>
    /// Shuts down the connected (idle) daemon and starts the current exe. Blocking.
    /// </summary>
    public bool RestartDaemon()
    {
        var c = _conn;
        if (c == null || !IsConnected) return false;

        int? pid = GetServerProcessId(c.Pipe) ?? DaemonInfo?.ProcessId;
        bool ownProcess = pid == Environment.ProcessId;

        if (c.Mode == ProtocolMode.Modern)
        {
            // Mark intentional first: the daemon closes the pipe right after acknowledging.
            c.Intentional = true;
            var resp = SendRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Shutdown }).GetAwaiter().GetResult();
            if (resp?.Success != true)
            {
                c.Intentional = false;
                LogDaemon($"[Restart] Daemon refused shutdown: {resp?.Error ?? "(no response)"}");
                return false;
            }
            CloseConnection(c, intentional: true);
        }
        else
        {
            // Legacy daemons have no SHUTDOWN; terminate the exact pipe server process.
            if (pid == null || ownProcess) return false;
            CloseConnection(c, intentional: true);
            try
            {
                using var p = Process.GetProcessById(pid.Value);
                if (!string.Equals(p.ProcessName, "sterm-daemon", StringComparison.OrdinalIgnoreCase))
                {
                    LogDaemon($"[Restart] Pipe server pid {pid} is '{p.ProcessName}', not killing");
                    return false;
                }
                LogDaemon($"[Restart] Killing legacy daemon pid {pid}");
                p.Kill();
            }
            catch (Exception ex)
            {
                LogDaemon($"[Restart] Kill failed: {ex.Message}");
            }
        }

        if (pid != null && !ownProcess)
        {
            try
            {
                using var p = Process.GetProcessById(pid.Value);
                p.WaitForExit(5000);
            }
            catch { /* already gone */ }
        }

        return StartDaemonAndConnect();
    }

    /// <summary>
    /// Starts the daemon process and waits for it to become available. Blocking.
    /// </summary>
    public bool StartDaemonAndConnect(int maxRetries = 20, int retryDelayMs = 500)
    {
        if (_disposed) return false;
        try
        {
            Process? proc = null;
            bool launched = DaemonLauncher != null ? DaemonLauncher() : (proc = LaunchDaemonProcess()) != null;
            if (!launched)
            {
                LogDaemon("[TryStart] Launch failed");
                return false;
            }

            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                if (TryConnect(1000))
                {
                    LogDaemon($"[TryStart] Connected on attempt {attempt + 1}");
                    return true;
                }

                if (proc is { HasExited: true })
                {
                    // The new process may have exited because an old instance still held the
                    // mutex; one more connect attempt covers "someone else started it".
                    LogDaemon($"[TryStart] Daemon process exited with code {proc.ExitCode}");
                    return TryConnect(500);
                }

                Thread.Sleep(retryDelayMs);
            }

            LogDaemon("[TryStart] All attempts failed");
            return false;
        }
        catch (Exception ex)
        {
            LogDaemon($"[TryStart] Exception: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private Process? LaunchDaemonProcess()
    {
        var exePath = FindDaemonExecutable();
        LogDaemon($"[TryStart] FindDaemonExecutable: {exePath ?? "(null)"}");
        if (exePath == null) return null;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var arg in DaemonLaunchArguments(PipeName, ShepherdTerm.Core.Config.ShepherdInstance.Current))
            psi.ArgumentList.Add(arg);

        var proc = Process.Start(psi);
        LogDaemon($"[TryStart] Process.Start: pid={proc?.Id}");
        return proc;
    }

    /// <summary>
    /// Arguments for a daemon this client starts: its pipe (when not the default) and, for a separate
    /// instance, <c>--instance</c>/<c>--home</c> so the daemon logs into that instance's folder. None
    /// for the default instance (unchanged behaviour).
    /// </summary>
    public static IReadOnlyList<string> DaemonLaunchArguments(string pipeName, ShepherdTerm.Core.Config.ShepherdInstance instance)
    {
        var args = new List<string>();
        if (pipeName != DaemonProtocol.DefaultPipeName)
            args.AddRange(["--pipe", pipeName]);
        if (instance.Name != null)
            args.AddRange([ShepherdTerm.Core.Config.ShepherdInstance.InstanceOption, instance.Name]);
        if (!instance.IsDefaultHome)
            args.AddRange([ShepherdTerm.Core.Config.ShepherdInstance.HomeOption, instance.Home]);
        return args;
    }

    private static string? DefaultExpectedBuildId()
    {
        var exe = FindDaemonExecutable();
        return exe == null ? null : DaemonBuildInfo.ComputeBuildId(Path.GetDirectoryName(exe));
    }

    /// <summary>The daemon's executable file name: <c>sterm-daemon.exe</c> on Windows, <c>sterm-daemon</c> elsewhere.</summary>
    public static string DaemonExecutableName(OsKind os) => HostOs.ExecutableName("sterm-daemon", os);

    /// <summary>
    /// Where an installed daemon sits relative to the app: next to it, and on macOS also in the
    /// <c>Contents/MacOS</c> folder of the app bundle the app runs from.
    /// </summary>
    public static IReadOnlyList<string> InstalledDaemonCandidates(string appDir, OsKind os)
    {
        var name = DaemonExecutableName(os);
        var list = new List<string> { HostOs.Join(os, appDir, name) };
        if (os == OsKind.MacOS && ShepherdTerm.Core.Terminal.Pty.UnixPtySpawner.MacBundleExecutableDirectory(appDir) is { } macos)
        {
            var inBundle = HostOs.Join(os, macos, name);
            if (!list.Contains(inBundle))
                list.Add(inBundle);
        }
        return list;
    }

    public static string? FindDaemonExecutable()
    {
        var appDir = AppContext.BaseDirectory;
        var exeName = DaemonExecutableName(HostOs.Current);

        // 1. Next to the current executable (deployed/published scenario; macOS: also inside the .app bundle)
        foreach (var installed in InstalledDaemonCandidates(appDir, HostOs.Current))
        {
            if (File.Exists(installed)) return installed;
        }
        string candidate;

        // 2. Sibling project build output (dev build scenario)
        //    appDir is e.g. .../src/ShepherdTerm/bin/Debug/net10.0-windows10.0.17763.0/
        //    daemon is at   .../src/ShepherdTerm.Daemon/bin/Debug/net10.0-windows/sterm-daemon.exe
        try
        {
            var dir = new DirectoryInfo(appDir);
            while (dir != null && !string.Equals(dir.Name, "src", StringComparison.OrdinalIgnoreCase))
                dir = dir.Parent;

            if (dir != null)
            {
                var daemonBin = Path.Combine(dir.FullName, "ShepherdTerm.Daemon", "bin");
                if (Directory.Exists(daemonBin))
                {
                    var config = appDir.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
                    var configDir = Path.Combine(daemonBin, config);
                    if (Directory.Exists(configDir))
                    {
                        foreach (var tfmDir in Directory.GetDirectories(configDir))
                        {
                            candidate = Path.Combine(tfmDir, exeName);
                            if (File.Exists(candidate)) return candidate;
                        }
                    }

                    foreach (var exe in Directory.GetFiles(daemonBin, exeName, SearchOption.AllDirectories))
                        return exe;
                }
            }
        }
        catch
        {
            // Filesystem errors during search — not critical
        }

        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    private static int? GetServerProcessId(Stream stream)
    {
        // Unix: no such call for a socket here; the daemon reports its pid in HELLO (DaemonInfo.ProcessId).
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (stream is not NamedPipeClientStream pipe) return null;
            return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ? (int)pid : null;
        }
        catch
        {
            return null;
        }
    }

    private void SetOutdated(bool outdated)
    {
        IsDaemonOutdated = outdated;
        StatusMessage = outdated ? "Daemon outdated — restart to update" : null;
        if (outdated)
            LogDaemon("[Connect] Connected daemon is outdated (different build or protocol).");
        try { StatusChanged?.Invoke(); } catch { }
    }

    // ───────────────────────────── Writer ─────────────────────────────

    private async Task WriterLoopAsync(Connection c)
    {
        var batch = new MemoryStream();
        var writeData = new MemoryStream();
        string? writePane = null;
        var reader = c.Outbox.Reader;

        void FlushPendingWrite()
        {
            if (writePane == null) return;
            var req = new DaemonRequest
            {
                Type = DaemonMessageTypes.SessionWrite,
                PaneId = writePane,
                Data = Convert.ToBase64String(writeData.GetBuffer(), 0, (int)writeData.Length),
                NoReply = true,
            };
            AppendLine(c, batch, req, waiterId: 0);
            Interlocked.Increment(ref _writeLinesSent);
            writePane = null;
            writeData.SetLength(0);
        }

        try
        {
            while (await reader.WaitToReadAsync(c.Cts.Token).ConfigureAwait(false))
            {
                batch.SetLength(0);
                while (batch.Length < MaxBatchBytes && reader.TryRead(out var msg))
                {
                    if (msg.WriteData != null)
                    {
                        var pane = msg.Request.PaneId!;
                        if (writePane != null &&
                            (!string.Equals(writePane, pane, StringComparison.Ordinal)
                             || writeData.Length + msg.WriteData.Length > MaxCoalescedWriteBytes))
                        {
                            FlushPendingWrite();
                        }
                        writePane = pane;
                        writeData.Write(msg.WriteData, 0, msg.WriteData.Length);
                        continue;
                    }

                    FlushPendingWrite();
                    AppendLine(c, batch, msg.Request, msg.Request.Id ?? 0);
                }
                FlushPendingWrite();

                if (batch.Length > 0)
                    await c.Pipe.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length), c.Cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!c.Intentional)
                LogDaemon($"[Writer] {ex.GetType().Name}: {ex.Message}");
            // Unblock the listen loop so the loss is reported.
            try { c.Pipe.Dispose(); } catch { }
        }
    }

    private static void AppendLine(Connection c, MemoryStream batch, DaemonRequest req, long waiterId)
    {
        // A v1 daemon answers every line, untagged and in order: remember who is waiting.
        if (c.Mode != ProtocolMode.Modern)
            c.UntaggedFifo.Enqueue(waiterId);
        var json = JsonSerializer.SerializeToUtf8Bytes(req);
        batch.Write(json, 0, json.Length);
        batch.WriteByte((byte)'\n');
    }

    // ───────────────────────────── Reader ─────────────────────────────

    private void ListenLoop(Connection c)
    {
        try
        {
            var reader = new PipeLineReader(c.Pipe);
            while (!c.Cts.IsCancellationRequested)
            {
                var line = reader.ReadLine();
                if (line == null) break;
                if (line.Length == 0) continue;
                HandleLine(c, line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            LogDaemon($"[Listen] Unexpected {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            OnConnectionLost(c);
        }
    }

    private void HandleLine(Connection c, string line)
    {
        DaemonWireMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<DaemonWireMessage>(line);
        }
        catch (JsonException)
        {
            Interlocked.Increment(ref _malformedLines);
            return;
        }
        if (msg == null)
        {
            Interlocked.Increment(ref _malformedLines);
            return;
        }

        if (msg.Success.HasValue)
        {
            HandleResponse(c, msg);
            return;
        }

        if (!string.IsNullOrEmpty(msg.Type))
        {
            try { DispatchEvent(msg); }
            catch (Exception ex) { LogDaemon($"[Listen] Event handler threw: {ex.GetType().Name}: {ex.Message}"); }
        }
        else
        {
            Interlocked.Increment(ref _malformedLines);
        }
    }

    private void HandleResponse(Connection c, DaemonWireMessage msg)
    {
        long waiter;
        if (msg.Id is long id)
        {
            if (c.Mode == ProtocolMode.Unknown)
            {
                c.Mode = ProtocolMode.Modern;
                c.UntaggedFifo.Clear();
            }
            waiter = id;
        }
        else if (c.Mode == ProtocolMode.Modern)
        {
            Interlocked.Increment(ref _droppedResponses);
            return;
        }
        else
        {
            if (c.Mode == ProtocolMode.Unknown)
                c.Mode = ProtocolMode.Legacy;
            if (!c.UntaggedFifo.TryDequeue(out waiter))
            {
                Interlocked.Increment(ref _droppedResponses);
                return;
            }
        }

        if (waiter != 0 && c.Pending.TryRemove(waiter, out var tcs))
        {
            tcs.TrySetResult(new DaemonResponse { Id = msg.Id, Success = msg.Success!.Value, Error = msg.Error, Data = msg.Data });
        }
        else
        {
            Interlocked.Increment(ref _droppedResponses); // late (timed out) or fire-and-forget ack
        }
    }

    private void DispatchEvent(DaemonWireMessage evt)
    {
        switch (evt.Type)
        {
            case DaemonMessageTypes.EventOutput:
                if (evt.PaneId != null && evt.Data != null)
                {
                    byte[] bytes;
                    try { bytes = Convert.FromBase64String(evt.Data); }
                    catch (FormatException) { Interlocked.Increment(ref _malformedLines); return; }
                    RawOutputReceived?.Invoke(evt.PaneId, bytes);
                }
                break;
            case DaemonMessageTypes.EventExited:
                if (evt.PaneId != null)
                {
                    _attachedPanes.TryRemove(evt.PaneId, out _);
                    SessionExited?.Invoke(evt.PaneId, int.TryParse(evt.Data, out var code) ? code : -1);
                }
                break;
            case DaemonMessageTypes.EventTitleChanged:
                if (evt.PaneId != null && evt.Data != null)
                    TitleChanged?.Invoke(evt.PaneId, evt.Data);
                break;
            case DaemonMessageTypes.EventCwdChanged:
                if (evt.PaneId != null && evt.Data != null)
                    CwdChanged?.Invoke(evt.PaneId, evt.Data);
                break;
            case DaemonMessageTypes.EventBell:
                if (evt.PaneId != null)
                    BellReceived?.Invoke(evt.PaneId);
                break;
            case DaemonMessageTypes.EventDetached:
                if (evt.PaneId != null)
                {
                    _attachedPanes.TryRemove(evt.PaneId, out _);
                    LogDaemon($"[Listen] Pane {evt.PaneId} was taken over by another client");
                    Detached?.Invoke(evt.PaneId);
                }
                break;
        }
    }

    // ───────────────────────────── Connection teardown ─────────────────────────────

    private void CloseConnection(Connection c, bool intentional)
    {
        if (intentional) c.Intentional = true;
        lock (_connLock)
        {
            if (_conn == c)
            {
                _conn = null;
                _connected = false;
            }
        }

        // Let queued messages (e.g. a final close/detach) reach the daemon, briefly.
        c.Outbox.Writer.TryComplete();
        try { c.WriterTask.Wait(500); } catch { }
        try { c.Cts.Cancel(); } catch { }
        try { c.Pipe.Dispose(); } catch { }
        FailPending(c);
    }

    private void OnConnectionLost(Connection c)
    {
        if (Interlocked.Exchange(ref c.Lost, 1) != 0) return;

        bool wasCurrent;
        lock (_connLock)
        {
            wasCurrent = _conn == c;
            if (wasCurrent)
            {
                _conn = null;
                _connected = false;
            }
        }

        c.Outbox.Writer.TryComplete();
        try { c.Cts.Cancel(); } catch { }
        try { c.Pipe.Dispose(); } catch { }
        FailPending(c);

        if (c.Intentional || _disposed || !wasCurrent)
            return;

        _attachedPanes.Clear();
        DaemonInfo = null;
        LogDaemon("[Listen] Connection to daemon lost.");
        try { Disconnected?.Invoke(); }
        catch (Exception ex) { LogDaemon($"[Listen] Disconnected handler threw: {ex.Message}"); }
    }

    private static void FailPending(Connection c)
    {
        foreach (var key in c.Pending.Keys)
        {
            if (c.Pending.TryRemove(key, out var tcs))
                tcs.TrySetResult(null);
        }
        c.UntaggedFifo.Clear();
    }

    // ───────────────────────────── Requests ─────────────────────────────

    private Task<DaemonResponse?> SendRequestAsync(DaemonRequest request, TimeSpan? timeout = null)
    {
        var c = _conn;
        if (c == null || !_connected)
        {
            LogDaemon($"[SendRequest] Not connected; dropping {request.Type}");
            return Task.FromResult<DaemonResponse?>(null);
        }
        return SendRequestCoreAsync(c, request, timeout ?? RequestTimeout);
    }

    private async Task<DaemonResponse?> SendRequestCoreAsync(Connection c, DaemonRequest request, TimeSpan timeout)
    {
        long id = Interlocked.Increment(ref _nextId);
        request.Id = id;
        request.NoReply = null;
        var tcs = new TaskCompletionSource<DaemonResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Pending[id] = tcs;

        if (!c.Outbox.Writer.TryWrite(new Outgoing { Request = request }))
        {
            c.Pending.TryRemove(id, out _);
            return null;
        }
        if (Volatile.Read(ref c.Lost) != 0)
        {
            // Lost between registration and FailPending: make sure we do not wait for the timeout.
            if (c.Pending.TryRemove(id, out _)) return null;
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
            if (c.Pending.TryRemove(id, out var t))
            {
                Interlocked.Increment(ref _timedOutRequests);
                t.TrySetResult(null);
            }
        });

        var response = await tcs.Task.ConfigureAwait(false);
        if (request.Type != DaemonMessageTypes.Ping)
            LogDaemon($"[SendRequest] {request.Type} #{id} -> Success={response?.Success}, Error={response?.Error}, DataLen={response?.Data?.Length}");
        return response;
    }

    /// <summary>Enqueues a fire-and-forget message (no response expected).</summary>
    private bool Post(DaemonRequest request, byte[]? writeData = null)
    {
        var c = _conn;
        if (c == null || !_connected) return false;
        request.NoReply = true;
        return c.Outbox.Writer.TryWrite(new Outgoing { Request = request, WriteData = writeData });
    }

    public static void LogDaemon(string message)
    {
        var over = LogOverride;
        if (over != null)
        {
            try { over(message); } catch { }
            return;
        }
        try
        {
            var logDir = ShepherdTerm.Core.Config.ShepherdPaths.Home;
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, "daemon-debug.log");
            // FileShare.ReadWrite so daemon and client can append concurrently.
            using var fs = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var sw = new StreamWriter(fs);
            sw.Write($"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
        }
        catch { }
    }

    /// <summary>
    /// Creates or attaches to a daemon session. Attaching takes the pane over from any other client.
    /// Returns null on failure, or when this client already attached the pane (never attach twice).
    /// </summary>
    public async Task<DaemonSessionInfo?> CreateSessionAsync(
        string paneId, int cols, int rows, string? workingDirectory = null, string? command = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (!IsConnected) return null;
        if (!_attachedPanes.TryAdd(paneId, 0))
        {
            LogDaemon($"[CreateSession] {paneId} is already attached by this client; refusing duplicate attach");
            return null;
        }

        var response = await SendRequestAsync(new DaemonRequest
        {
            Type = DaemonMessageTypes.SessionCreate,
            PaneId = paneId,
            Cols = cols,
            Rows = rows,
            WorkingDirectory = workingDirectory,
            Command = command,
            Environment = environment is { Count: > 0 } ? new Dictionary<string, string>(environment) : null,
        }).ConfigureAwait(false);

        DaemonSessionInfo? info = null;
        if (response?.Success == true && response.Data != null)
        {
            try { info = JsonSerializer.Deserialize<DaemonSessionInfo>(response.Data); } catch { }
        }

        if (info == null)
        {
            _attachedPanes.TryRemove(paneId, out _);
            // The daemon may have attached us after a timeout; release ownership so it does not
            // keep routing that pane's output here.
            Post(new DaemonRequest { Type = DaemonMessageTypes.SessionDetach, PaneId = paneId });
        }
        return info;
    }

    /// <summary>Fire-and-forget input write. Ordered with all other messages; coalesced per pane.</summary>
    public Task WriteAsync(string paneId, byte[] data)
    {
        if (data.Length == 0) return Task.CompletedTask;
        Post(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, PaneId = paneId }, data.ToArray());
        return Task.CompletedTask;
    }

    public Task WriteAsync(string paneId, string text) => WriteAsync(paneId, Encoding.UTF8.GetBytes(text));

    /// <summary>Fire-and-forget resize.</summary>
    public Task ResizeAsync(string paneId, int cols, int rows)
    {
        Post(new DaemonRequest { Type = DaemonMessageTypes.SessionResize, PaneId = paneId, Cols = cols, Rows = rows });
        return Task.CompletedTask;
    }

    public async Task CloseSessionAsync(string paneId)
    {
        _attachedPanes.TryRemove(paneId, out _);
        await SendRequestAsync(new DaemonRequest
        {
            Type = DaemonMessageTypes.SessionClose,
            PaneId = paneId,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops receiving events for a pane without closing its session (it keeps running in the
    /// daemon and can be attached again later).
    /// </summary>
    public void DetachSession(string paneId)
    {
        if (_attachedPanes.TryRemove(paneId, out _))
            Post(new DaemonRequest { Type = DaemonMessageTypes.SessionDetach, PaneId = paneId });
    }

    public async Task<List<DaemonSessionInfo>> ListSessionsAsync()
    {
        var response = await SendRequestAsync(new DaemonRequest
        {
            Type = DaemonMessageTypes.SessionList,
        }).ConfigureAwait(false);

        if (response?.Success == true && response.Data != null)
        {
            try { return JsonSerializer.Deserialize<List<DaemonSessionInfo>>(response.Data) ?? []; }
            catch (JsonException) { }
        }
        return [];
    }

    public async Task<string?> GetSnapshotAsync(string paneId)
    {
        var response = await SendRequestAsync(new DaemonRequest
        {
            Type = DaemonMessageTypes.SessionSnapshot,
            PaneId = paneId,
        }, SnapshotTimeout).ConfigureAwait(false);

        return response?.Success == true ? response.Data : null;
    }

    public async Task<bool> PingAsync()
    {
        var response = await SendRequestAsync(new DaemonRequest
        {
            Type = DaemonMessageTypes.Ping,
        }).ConfigureAwait(false);
        return response?.Success == true;
    }

    /// <summary>Sends a raw request (diagnostics/tests).</summary>
    public Task<DaemonResponse?> SendRawRequestAsync(DaemonRequest request, TimeSpan? timeout = null)
        => SendRequestAsync(request, timeout);

    // ───────────────────────────── Test seams ─────────────────────────────

    /// <summary>Installs a connection over <paramref name="stream"/> without starting I/O threads.</summary>
    internal void TestAttach(Stream stream)
    {
        lock (_connLock)
        {
            _conn = new Connection(stream);
            _connected = true;
        }
    }

    /// <summary>Registers a waiter as if a request had been written (also queued for untagged/legacy matching).</summary>
    internal (long Id, Task<DaemonResponse?> Response) TestRegisterPending()
    {
        var c = _conn ?? throw new InvalidOperationException("Call TestAttach first");
        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<DaemonResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Pending[id] = tcs;
        if (c.Mode != ProtocolMode.Modern)
            c.UntaggedFifo.Enqueue(id);
        return (id, tcs.Task);
    }

    /// <summary>Simulates the timeout of a pending request.</summary>
    internal bool TestTimeout(long id)
    {
        var c = _conn;
        if (c == null || !c.Pending.TryRemove(id, out var tcs)) return false;
        tcs.TrySetResult(null);
        return true;
    }

    internal int TestPendingCount => _conn?.Pending.Count ?? 0;

    /// <summary>Runs the listen loop synchronously over <paramref name="input"/> until EOF.</summary>
    internal void TestRunListenLoop(Stream input)
    {
        if (_conn == null) TestAttach(input);
        var c = _conn!;
        c.Pipe = input;
        ListenLoop(c);
    }

    /// <summary>
    /// Closes the connection. Intentional: does NOT raise <see cref="Disconnected"/>, so the UI
    /// never mistakes app shutdown for a daemon crash. Pending requests complete with null.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var c = _conn;
        if (c != null)
            CloseConnection(c, intentional: true);
        _attachedPanes.Clear();
    }
}
