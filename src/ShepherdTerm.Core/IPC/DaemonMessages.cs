using System.Text.Json.Serialization;

namespace ShepherdTerm.Core.IPC;

/// <summary>
/// Wire protocol between ShepherdTerm.exe (<see cref="DaemonClient"/>) and sterm-daemon.exe.
///
/// Transport: one named pipe, newline-delimited UTF-8 JSON in both directions.
///
/// Protocol v2 (backward compatible with v1):
/// <list type="bullet">
/// <item>Every request may carry an <see cref="DaemonRequest.Id"/>; the daemon echoes it in the
/// matching <see cref="DaemonResponse.Id"/>. v1 daemons ignore the field and reply untagged, in order.</item>
/// <item>Requests with <see cref="DaemonRequest.NoReply"/> = true (input writes, resizes, detach) get no
/// response from a v2 daemon. v1 daemons still answer them; the client drops those replies.</item>
/// <item>HELLO returns <see cref="DaemonHelloInfo"/> (protocol version + build id); v1 daemons answer
/// "Unknown command", which the client treats as a legacy daemon.</item>
/// <item>SHUTDOWN asks an idle daemon (no live sessions) to exit, so an updated exe can be started.</item>
/// <item>Pane ownership: the last client to SESSION_CREATE (attach) a pane owns it. Events for the pane
/// go only to the owner; writes/resizes/closes from other clients are ignored. A previous owner gets a
/// DETACHED event when another client takes the pane over.</item>
/// </list>
/// Responses always contain "Success"; events never do. That is how the client tells them apart.
/// </summary>
public static class DaemonMessageTypes
{
    public const string SessionCreate = "SESSION_CREATE";
    public const string SessionWrite = "SESSION_WRITE";
    public const string SessionResize = "SESSION_RESIZE";
    public const string SessionClose = "SESSION_CLOSE";
    public const string SessionList = "SESSION_LIST";
    public const string SessionSnapshot = "SESSION_SNAPSHOT";
    /// <summary>Releases this client's ownership of a pane without closing the session (v2).</summary>
    public const string SessionDetach = "SESSION_DETACH";
    public const string Ping = "PING";
    /// <summary>Version handshake (v2). Response Data = <see cref="DaemonHelloInfo"/> JSON.</summary>
    public const string Hello = "HELLO";
    /// <summary>Asks the daemon to exit. Refused while live sessions exist (v2).</summary>
    public const string Shutdown = "SHUTDOWN";

    public const string EventOutput = "OUTPUT";
    public const string EventExited = "EXITED";
    public const string EventTitleChanged = "TITLE_CHANGED";
    public const string EventCwdChanged = "CWD_CHANGED";
    public const string EventBell = "BELL";
    /// <summary>Sent to the previous owner of a pane when another client attaches to it (v2).</summary>
    public const string EventDetached = "DETACHED";
}

public static class DaemonProtocol
{
    /// <summary>Bump when the wire protocol changes incompatibly or gains features the app relies on.</summary>
    public const int Version = 2;

    /// <summary>Protocol version assumed for daemons that do not understand HELLO.</summary>
    public const int LegacyVersion = 1;

    public const string DefaultPipeName = "sterm-daemon";

    /// <summary>Maximum accepted length of a single JSON line (bytes). Longer lines are discarded.</summary>
    public const int MaxLineBytes = 32 * 1024 * 1024;
}

public class DaemonRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Id { get; set; }
    public string Type { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaneId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Cols { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Rows { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkingDirectory { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Command { get; set; }
    /// <summary>Extra environment variables for a new shell (SESSION_CREATE; e.g. STERM_PANE_ID).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Environment { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; set; }
    /// <summary>When true a v2 daemon sends no response (fire-and-forget).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NoReply { get; set; }
}

public class DaemonResponse
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Id { get; set; }
    public bool Success { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; set; }
}

public class DaemonSessionInfo
{
    public string PaneId { get; set; } = "";
    public int Cols { get; set; }
    public int Rows { get; set; }
    public string WorkingDirectory { get; set; } = "";
    public string? Title { get; set; }
    public bool IsRunning { get; set; }
    /// <summary>True when the session already existed on the daemon (reconnect/attach).</summary>
    public bool IsExisting { get; set; }
    /// <summary>The shell's process id (null from older daemons).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProcessId { get; set; }
}

public class DaemonEvent
{
    public string Type { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaneId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; set; }
}

/// <summary>Daemon self-description returned by HELLO.</summary>
public class DaemonHelloInfo
{
    public int ProtocolVersion { get; set; }
    /// <summary>Assembly informational version of the daemon.</summary>
    public string? Version { get; set; }
    /// <summary>Content hash of the daemon's binaries (see <see cref="DaemonBuildInfo"/>).</summary>
    public string? BuildId { get; set; }
    public string? ExePath { get; set; }
    public int ProcessId { get; set; }
    /// <summary>Sessions whose shell is still running.</summary>
    public int LiveSessions { get; set; }
    /// <summary>Connected clients, including the one asking.</summary>
    public int Clients { get; set; }
}

/// <summary>
/// Superset of response and event fields, so each incoming line is deserialized once.
/// A line is a response iff <see cref="Success"/> is present.
/// </summary>
internal sealed class DaemonWireMessage
{
    public long? Id { get; set; }
    public bool? Success { get; set; }
    public string? Error { get; set; }
    public string? Type { get; set; }
    public string? PaneId { get; set; }
    public string? Data { get; set; }
}
