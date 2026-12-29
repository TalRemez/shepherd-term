using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cmux.Core.Services;

/// <summary>Identifies a pane: workspace → surface (tab) → pane.</summary>
public sealed record TeamsPaneRef(string WorkspaceId, string SurfaceId, string PaneId);

/// <summary>The one Teams user/chat allowed to drive cmux (recorded by the pairing flow).</summary>
public sealed record TeamsInboundPairing
{
    public string UserId { get; set; } = "";
    public string? DisplayName { get; set; }
    /// <summary>Chat the pairing message came from (null if the flow doesn't provide chatId).</summary>
    public string? ChatId { get; set; }
    public DateTimeOffset PairedAt { get; set; }
}

/// <summary>A one-time pairing code shown in Settings, waiting for "pair &lt;code&gt;" from Teams.</summary>
public sealed record TeamsPendingPairing
{
    public string Code { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public int FailedAttempts { get; set; }
}

/// <summary>A reply code (e.g. K7Q) and the pane it routes to.</summary>
public sealed record TeamsReplyCodeEntry
{
    public string Code { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string SurfaceId { get; set; } = "";
    public string PaneId { get; set; } = "";
    public string? WorkspaceName { get; set; }
    public string? PaneTitle { get; set; }
    public string? QuestionSummary { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastNotifiedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
    /// <summary>Set when a newer code replaced this one for the same pane.</summary>
    public DateTimeOffset? RetiredAt { get; set; }

    [JsonIgnore]
    public TeamsPaneRef Pane => new(WorkspaceId, SurfaceId, PaneId);

    public bool IsActive(DateTimeOffset now) => RetiredAt == null && now < ExpiresAt;

    /// <summary>The pane asked something that hasn't been answered from Teams yet.</summary>
    [JsonIgnore]
    public bool IsWaiting => AnsweredAt == null || AnsweredAt < LastNotifiedAt;
}

public sealed class TeamsInboundState
{
    public TeamsInboundPairing? Pairing { get; set; }
    public TeamsPendingPairing? PendingPairing { get; set; }
    public List<TeamsReplyCodeEntry> Codes { get; set; } = [];
    /// <summary>Most recent message ids (oldest first), for dedupe.</summary>
    public List<string> SeenMessageIds { get; set; } = [];
}

/// <summary>
/// Thread-safe, persisted inbound state (pairing, reply codes, seen message ids). The path is
/// injectable so tests never touch <c>%LOCALAPPDATA%</c>.
/// </summary>
public sealed class TeamsInboundStateStore
{
    public const int MaxSeenIds = 2000;

    public static string DefaultPath { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "teams-inbound-state.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string? _path;
    private readonly object _lock = new();
    private TeamsInboundState _state;

    /// <param name="path">State file (null = in memory only).</param>
    public TeamsInboundStateStore(string? path)
    {
        _path = path;
        _state = Load(path);
    }

    public string? Path => _path;

    /// <summary>Raised (outside the lock) after every change.</summary>
    public event Action? Changed;

    public T Read<T>(Func<TeamsInboundState, T> read)
    {
        lock (_lock) return read(_state);
    }

    public T Update<T>(Func<TeamsInboundState, T> update)
    {
        T result;
        lock (_lock)
        {
            result = update(_state);
            Save();
        }
        try { Changed?.Invoke(); } catch { }
        return result;
    }

    public void Update(Action<TeamsInboundState> update) => Update(s => { update(s); return 0; });

    /// <summary>Records a message id. Returns false if it was already seen.</summary>
    public bool TryMarkSeen(string id) => Update(s =>
    {
        if (s.SeenMessageIds.Contains(id, StringComparer.Ordinal))
            return false;
        s.SeenMessageIds.Add(id);
        if (s.SeenMessageIds.Count > MaxSeenIds)
            s.SeenMessageIds.RemoveRange(0, s.SeenMessageIds.Count - MaxSeenIds);
        return true;
    });

    private static TeamsInboundState Load(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new TeamsInboundState();
            var json = File.ReadAllText(path);
            var state = JsonSerializer.Deserialize<TeamsInboundState>(json, JsonOptions) ?? new TeamsInboundState();
            state.Codes ??= [];
            state.SeenMessageIds ??= [];
            return state;
        }
        catch
        {
            // Corrupt state: start fresh (unpaired, so nothing can be routed until re-paired).
            return new TeamsInboundState();
        }
    }

    private void Save()
    {
        if (string.IsNullOrEmpty(_path))
            return;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Persistence is best effort; in-memory state stays authoritative.
        }
    }
}
