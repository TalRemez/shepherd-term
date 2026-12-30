using System.Text.Json;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>
/// The agent session per pane (<see cref="AgentSessionInfo"/>), written to <c>pane-agents.json</c>
/// shortly after every change (debounced, so a burst of hook events is one write) instead of only
/// at exit: the point is to survive a reboot or a crash. Saving session.json instead would capture
/// every pane's buffer, which is too expensive per hook event. Thread-safe.
/// </summary>
public sealed class PaneAgentSessionStore : IPaneAgentSessionSource, IDisposable
{
    public const int MaxEntries = 500;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _lock = new();
    private readonly object _fileLock = new();
    private readonly Dictionary<string, AgentSessionInfo> _sessions = new(StringComparer.Ordinal);
    private readonly string? _path;
    private readonly TimeSpan _debounce;
    private Timer? _timer;
    private bool _dirty;

    /// <param name="path">File to persist to (null = memory only).</param>
    /// <param name="debounce">Delay between a change and the write (default 1 s).</param>
    public PaneAgentSessionStore(string? path, TimeSpan? debounce = null)
    {
        _path = path;
        _debounce = debounce ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>%LOCALAPPDATA%\cmux\pane-agents.json</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "pane-agents.json");

    /// <summary>Raised after a pane's record changed (any thread).</summary>
    public event Action<string, AgentSessionInfo?>? Changed;

    /// <summary>Errors while loading/saving (never thrown).</summary>
    public Action<string>? Log { get; set; }

    public AgentSessionInfo? Get(string paneId)
    {
        lock (_lock)
            return _sessions.GetValueOrDefault(paneId);
    }

    public IReadOnlyDictionary<string, AgentSessionInfo> All()
    {
        lock (_lock)
            return new Dictionary<string, AgentSessionInfo>(_sessions, StringComparer.Ordinal);
    }

    /// <summary>Records (and schedules a save of) the pane's agent session.</summary>
    public void Set(string paneId, AgentSessionInfo session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(paneId, out var existing) && existing == session)
                return;
            _sessions[paneId] = session;
            Trim();
            ScheduleSave();
        }
        Changed?.Invoke(paneId, session);
    }

    /// <summary>Takes a record restored from session.json unless a newer one is already known.</summary>
    public void Merge(string paneId, AgentSessionInfo? session)
    {
        if (session == null)
            return;
        lock (_lock)
        {
            if (_sessions.TryGetValue(paneId, out var existing) && existing.UpdatedAt >= session.UpdatedAt)
                return;
            _sessions[paneId] = session;
        }
        Changed?.Invoke(paneId, session);
    }

    /// <summary>The pane was closed by the user: forget its agent.</summary>
    public void Remove(string paneId)
    {
        lock (_lock)
        {
            if (!_sessions.Remove(paneId))
                return;
            ScheduleSave();
        }
        Changed?.Invoke(paneId, null);
    }

    private void Trim()
    {
        if (_sessions.Count <= MaxEntries)
            return;
        foreach (var old in _sessions.OrderBy(kv => kv.Value.UpdatedAt).Take(_sessions.Count - MaxEntries).Select(kv => kv.Key).ToList())
            _sessions.Remove(old);
    }

    private void ScheduleSave()
    {
        if (_path == null)
            return;
        _dirty = true;
        _timer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Loads the file (missing or unreadable = empty). Replaces the in-memory records.</summary>
    public void Load()
    {
        if (_path == null || !File.Exists(_path))
            return;
        try
        {
            var json = File.ReadAllText(_path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, AgentSessionInfo>>(json, JsonOptions) ?? [];
            lock (_lock)
            {
                _sessions.Clear();
                foreach (var (pane, session) in loaded)
                {
                    if (!string.IsNullOrEmpty(pane) && session != null)
                        _sessions[pane] = session;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log?.Invoke($"pane-agents load failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Writes pending changes now (atomic replace). Called by the debounce timer and at exit.</summary>
    public void Flush()
    {
        if (_path == null)
            return;
        // One writer at a time, and a Flush never returns while another one is still writing.
        lock (_fileLock)
        {
            string json;
            lock (_lock)
            {
                if (!_dirty)
                    return;
                _dirty = false;
                json = JsonSerializer.Serialize(_sessions, JsonOptions);
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log?.Invoke($"pane-agents save failed: {ex.GetType().Name}: {ex.Message}");
                lock (_lock)
                    _dirty = true;
            }
        }
    }

    public void Dispose()
    {
        Flush();
        _timer?.Dispose();
    }
}
