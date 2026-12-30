using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cmux.Core.Services;

/// <summary>
/// Appends timeline events as JSON lines to <c>&lt;dir&gt;\&lt;yyyy-MM-dd&gt;.jsonl</c> (local date of the
/// event), default <c>%LOCALAPPDATA%\cmux\logs\agent-timeline</c>. Files older than the retention
/// (default 14 days; 0 = keep) are deleted on the first write of each day. Events are cleaned by the
/// recorder (no prompt or answer text, secrets redacted, session id prefixes only) and written as is.
/// <see cref="Append"/> only queues; the write happens on the thread pool (or in <see cref="Flush"/>),
/// so callers on the UI thread never wait for the disk. Never throws.
/// </summary>
public sealed class AgentTimelineLog
{
    public const int DefaultRetentionDays = 14;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ConcurrentQueue<AgentTimelineEvent> _queue = new();
    private readonly object _writeLock = new();
    private readonly Func<int> _retentionDays;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeZoneInfo _zone;
    private int _draining;
    private DateTime? _prunedFor;

    /// <param name="directory">Folder for the daily files (tests: a temp folder).</param>
    /// <param name="retentionDays">Days to keep (read per prune; 0 = keep everything).</param>
    public AgentTimelineLog(string directory, Func<int>? retentionDays = null, Func<DateTimeOffset>? utcNow = null, TimeZoneInfo? zone = null)
    {
        Directory = directory;
        _retentionDays = retentionDays ?? (() => DefaultRetentionDays);
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "logs", "agent-timeline");

    public string Directory { get; }

    /// <summary>Write errors (never thrown).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Write on the caller's thread instead of the thread pool (tests).</summary>
    public bool Synchronous { get; init; }

    public string PathFor(DateTime localDate) =>
        Path.Combine(Directory, localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    public static string Serialize(AgentTimelineEvent e) => JsonSerializer.Serialize(new Line
    {
        At = e.At,
        Pane = e.PaneId,
        Kind = e.Kind,
        State = e.State,
        Source = e.Source,
        Title = e.Title,
        Detail = e.Detail,
        Agent = e.Agent,
        Session = AgentTimelineText.SessionPrefix(e.Session),
        Length = e.Length,
    }, JsonOptions);

    /// <summary>Parses one line written by <see cref="Serialize"/> (null when malformed).</summary>
    public static AgentTimelineEvent? Parse(string line)
    {
        try
        {
            var l = JsonSerializer.Deserialize<Line>(line, JsonOptions);
            return l == null ? null : new AgentTimelineEvent
            {
                At = l.At, PaneId = l.Pane ?? "", Kind = l.Kind, State = l.State, Source = l.Source,
                Title = l.Title, Detail = l.Detail, Agent = l.Agent, Session = l.Session, Length = l.Length,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class Line
    {
        public DateTimeOffset At { get; set; }
        public string? Pane { get; set; }
        public AgentTimelineEventKind Kind { get; set; }
        public PaneActivity? State { get; set; }
        public string? Source { get; set; }
        public string? Title { get; set; }
        public string? Detail { get; set; }
        public string? Agent { get; set; }
        public string? Session { get; set; }
        public int? Length { get; set; }
    }

    public void Append(AgentTimelineEvent e)
    {
        _queue.Enqueue(e);
        if (Synchronous)
        {
            Flush();
            return;
        }
        if (Interlocked.Exchange(ref _draining, 1) == 0)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Flush(); }
                finally { Interlocked.Exchange(ref _draining, 0); }
                // Something queued after the last dequeue but before the flag reset.
                if (!_queue.IsEmpty && Interlocked.Exchange(ref _draining, 1) == 0)
                    ThreadPool.QueueUserWorkItem(_ => { try { Flush(); } finally { Interlocked.Exchange(ref _draining, 0); } });
            });
    }

    /// <summary>Writes everything queued now (also at exit).</summary>
    public void Flush()
    {
        lock (_writeLock)
        {
            if (_queue.IsEmpty)
                return;
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                PruneIfNewDay();
                // Group consecutive events by file so a burst is one open/append.
                string? path = null;
                var sb = new StringBuilder();
                while (_queue.TryDequeue(out var e))
                {
                    var target = PathFor(TimeZoneInfo.ConvertTime(e.At, _zone).Date);
                    if (path != null && path != target)
                    {
                        File.AppendAllText(path, sb.ToString());
                        sb.Clear();
                    }
                    path = target;
                    sb.Append(Serialize(e)).Append('\n');
                }
                if (path != null && sb.Length > 0)
                    File.AppendAllText(path, sb.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log?.Invoke($"agent timeline write failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void PruneIfNewDay()
    {
        var today = TimeZoneInfo.ConvertTime(_now(), _zone).Date;
        if (_prunedFor == today)
            return;
        _prunedFor = today;
        Prune();
    }

    /// <summary>Deletes daily files outside the retention window (today counts as day 1). Returns how many.</summary>
    public int Prune()
    {
        var days = _retentionDays();
        if (days <= 0 || !System.IO.Directory.Exists(Directory))
            return 0;
        var oldest = TimeZoneInfo.ConvertTime(_now(), _zone).Date.AddDays(-(Math.Min(days, 3650) - 1));
        var deleted = 0;
        try
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.jsonl"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date >= oldest)
                    continue;
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log?.Invoke($"agent timeline prune failed: {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"agent timeline prune failed: {ex.GetType().Name}");
        }
        return deleted;
    }
}
